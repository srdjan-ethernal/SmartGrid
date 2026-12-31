using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmartGrid.Core.Learning;

namespace SmartGrid.Web.Data;

/// <summary>Where the language model runs: a llama-server on this computer or in the network of the utility, never outside it.</summary>
/// <param name="Program">When given together with <paramref name="File"/>, the application starts the server itself.</param>
/// <param name="Device">Graphics card, as llama-server calls it. Empty for the processor.</param>
public sealed record LanguageOptions(Uri Address, string Program, string File, string Device, string? Problem)
{
    public static LanguageOptions Read(IConfiguration configuration)
    {
        var section = configuration.GetSection("Models:Language");
        var text = section["Address"] is { Length: > 0 } a ? a : "http://127.0.0.1:5341";
        var good = Uri.TryCreate(text, UriKind.Absolute, out var address) && address.Scheme is "http" or "https";
        address ??= new("http://127.0.0.1:5341");
        var problem = !good ? L($"Adresa jezičkog modela „{text}“ nije ispravna.")
            : !IsInside(address) ? L($"Adresa jezičkog modela „{text}“ je izvan mreže preduzeća. Podaci se ne šalju napolje, pa se ne koristi.") : null;
        return new(address, section["Program"] ?? "", section["File"] ?? "", section["Device"] ?? "", problem);
    }

    /// <summary>This computer, a private address, or a name without a dot or in a local domain.</summary>
    public static bool IsInside(Uri address)
    {
        var host = address.IdnHost;
        if (IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            if (IPAddress.IsLoopback(ip) || ip.IsIPv6UniqueLocal) return true;
            var b = ip.MapToIPv4().GetAddressBytes();
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && (b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168);
        }
        return !host.Contains('.') || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }
}

/// <param name="Confidence">How sure the model was of the least sure word of its answer.</param>
/// <param name="ByRules">The model did not answer, so the lists of words did.</param>
public sealed record Reading<T>(T Value, double Confidence, bool ByRules);

/// <summary>Asks the language model. When it does not run or answers nonsense, the plain lists of words answer instead, so nothing ever waits for it.</summary>
public sealed class LanguageModel(IHttpClientFactory clients, LanguageOptions options, ModelBook book, ILogger<LanguageModel> logger)
{
    public const string Client = "language";
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(20), Pause = TimeSpan.FromSeconds(20);
    private readonly SemaphoreSlim _one = new(1, 1);
    private long _silentUntil;

    public LanguageOptions Options => options;
    /// <summary>The last answer took so long. Null before the first one.</summary>
    public TimeSpan? Took { get; private set; }

    public async Task<bool> IsAliveAsync(CancellationToken cancel = default)
    {
        if (options.Problem is not null) return false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(2));
            using var response = await clients.CreateClient(Client).GetAsync(new Uri(options.Address, "health"), limit.Token);
            if (response.IsSuccessStatusCode) Interlocked.Exchange(ref _silentUntil, 0);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { return false; }
    }

    public async Task<Reading<AskCommand>> AskAsync(string text, Func<string, bool> isPlace, CancellationToken cancel = default) =>
        await RunAsync(LanguageTask.Ask, text, json => LanguageTasks.ParseAsk(json, text), cancel) ?? new(LanguageRules.Ask(text, isPlace), 0, true);

    /// <summary>A danger that either the model or the lists of words has noticed is a danger.</summary>
    public async Task<Reading<CallReading>> CallAsync(string text, CancellationToken cancel = default)
    {
        var rules = LanguageRules.Call(text);
        return await RunAsync(LanguageTask.Call, text, json => LanguageTasks.ParseCall(json, text), cancel) is { } r ? r with { Value = LanguageRules.Join(r.Value, rules) } : new(rules, 0, true);
    }

    public async Task<Reading<NoteReading>> NoteAsync(string text, CancellationToken cancel = default) =>
        await RunAsync(LanguageTask.Note, text, LanguageTasks.ParseNote, cancel) ?? new(LanguageRules.Note(text), 0, true);

    private async Task<Reading<T>?> RunAsync<T>(LanguageTask task, string text, Func<string, T?> parse, CancellationToken cancel) where T : class
    {
        if (options.Problem is not null || !book.Runs(LanguageTasks.Name) || Environment.TickCount64 < Interlocked.Read(ref _silentUntil)) return null;
        text = text.Trim();
        if (text.Length > LanguageTasks.MaxText) text = text[..LanguageTasks.MaxText];
        var body = new JsonObject
        {
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = LanguageTasks.Prompt(task) }, new JsonObject { ["role"] = "user", ["content"] = text }),
            ["temperature"] = 0, ["max_tokens"] = 160, ["logprobs"] = true, ["cache_prompt"] = true,
            ["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false },
            ["response_format"] = new JsonObject { ["type"] = "json_schema", ["json_schema"] = new JsonObject { ["name"] = "answer", ["schema"] = JsonNode.Parse(LanguageTasks.Schema(task)) } },
        };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Longest);
        try
        {
            await _one.WaitAsync(limit.Token);
            try
            {
                var watch = Stopwatch.StartNew();
                using var response = await clients.CreateClient(Client).PostAsJsonAsync(new Uri(options.Address, "v1/chat/completions"), body, limit.Token);
                response.EnsureSuccessStatusCode();
                var choice = (await response.Content.ReadFromJsonAsync<JsonNode>(limit.Token))?["choices"]?[0];
                Took = watch.Elapsed;
                var answer = choice?["message"]?["content"]?.GetValue<string>() ?? "";
                var least = choice?["logprobs"]?["content"] is JsonArray words ? words.Select(w => w?["logprob"]?.GetValue<double>() ?? 0).DefaultIfEmpty(0).Min() : 0;
                if (parse(answer) is { } value) return new(value, Math.Exp(Math.Min(0, least)), false);
                logger.LogWarning("The language model gave an answer of another shape for a text of {Length} characters", text.Length);
            }
            finally { _one.Release(); }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException || ex is OperationCanceledException && !cancel.IsCancellationRequested)
        {
            // Nobody waits for it again and again.
            Interlocked.Exchange(ref _silentUntil, Environment.TickCount64 + (long)Pause.TotalMilliseconds);
            logger.LogDebug("The language model does not answer: {Reason}", ex.Message);
        }
        return null;
    }
}

/// <summary>Starts the server of the language model together with the application, when it is told where the program and the model are.</summary>
public sealed class LanguageServer(LanguageOptions options, LanguageModel model, ModelBook book, ILogger<LanguageServer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (options.Program == "" || options.File == "" || options.Problem is not null) return;
        if (!options.Address.IsLoopback) { logger.LogWarning("The language model is on another computer, so it is not started from here"); return; }
        if (!File.Exists(options.Program) || !File.Exists(options.File)) { logger.LogWarning("The language model cannot be started: the program or the model is not where the settings say"); return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            // One from an earlier run, or started by hand, is as good.
            if (!book.Runs(LanguageTasks.Name) || await model.IsAliveAsync(stoppingToken))
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
                continue;
            }
            var start = new ProcessStartInfo(options.Program) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in new[] { "-m", options.File, "--host", options.Address.Host, "--port", options.Address.Port.ToString(), "-c", "2048", "-np", "1", "--log-disable" }) start.ArgumentList.Add(a);
            foreach (var a in options.Device == "" ? new[] { "--device", "none", "-ngl", "0" } : ["--device", options.Device, "-ngl", "99"]) start.ArgumentList.Add(a);
            // With some drivers the fast path for matrices gives wrong answers.
            start.Environment["GGML_VK_DISABLE_COOPMAT"] = start.Environment["GGML_VK_DISABLE_COOPMAT2"] = "1";
            using var process = Process.Start(start);
            if (process is null) return;
            logger.LogInformation("The language model has been started, process {Id}", process.Id);
            try { await process.WaitForExitAsync(stoppingToken); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            logger.LogWarning("The language model has stopped with code {Code}, it is started again in a minute", process.ExitCode);
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }
}
